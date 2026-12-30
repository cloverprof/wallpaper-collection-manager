using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace WallArchivist.Services;

/// <summary>
/// Unified factory and decorator for MenuFlyout / Flyout surfaces across the app.
/// Uses WinUI 3 native DesktopAcrylicBackdrop when supported, falling back cleanly
/// to opaque solid presenter surfaces in Low-Memory or High-Contrast modes.
/// </summary>
internal static class UiFlyouts
{
    private sealed class FlyoutDecoration
    {
        public DesktopAcrylicBackdrop? Acrylic;
        public Style? OriginalFlyoutStyle;
        public Style? OriginalMenuStyle;
        public Surface? Solid;
    }

    private static readonly ConditionalWeakTable<FlyoutBase, FlyoutDecoration> Decorated = new();
    private static readonly AccessibilitySettings s_accessibility = new();

    private static readonly Color SolidDarkBackground = Color.FromArgb(0xFF, 0x1E, 0x22, 0x2A);
    private static readonly Color SolidDarkBorder = Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Color SolidLightBackground = Color.FromArgb(0xFF, 0xF7, 0xF8, 0xFB);
    private static readonly Color SolidLightBorder = Color.FromArgb(0x1A, 0x00, 0x00, 0x00);

    // ThemeService paints the same BackgroundBrush and TextPrimaryBrush instances on
    // every system color change, including switches between two high contrast themes.
    private sealed class Surface(SolidColorBrush background, SolidColorBrush border, ElementTheme theme)
    {
        internal SolidColorBrush Background { get; } = background;
        internal SolidColorBrush Border { get; } = border;
        internal ElementTheme Theme { get; } = theme;
        internal Thickness Thickness { get; } = new(theme == ElementTheme.Default ? 2 : 1);

        private Style? _flyout;
        private Style? _menu;
        internal Style FlyoutStyle => _flyout ??= Build(typeof(FlyoutPresenter), "DefaultFlyoutPresenterStyle");
        internal Style MenuStyle => _menu ??= Build(typeof(MenuFlyoutPresenter), "DefaultMenuFlyoutPresenterStyle");

        private Style Build(Type targetType, string baseStyleKey)
        {
            var style = new Style(targetType);
            if (Application.Current.Resources.TryGetValue(baseStyleKey, out var value) && value is Style baseStyle)
                style.BasedOn = baseStyle;
            if (Theme != ElementTheme.Default)
                style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, Theme));
            style.Setters.Add(new Setter(Control.BackgroundProperty, Background));
            style.Setters.Add(new Setter(Control.BorderBrushProperty, Border));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, Thickness));
            return style;
        }
    }

    private static Surface? s_dark, s_light, s_highContrast;

    internal static MenuFlyout CreateMenu(FlyoutPlacementMode placement = FlyoutPlacementMode.Bottom)
    {
        var menu = new MenuFlyout { Placement = placement };
        Decorate(menu);
        return menu;
    }

    internal static T Decorate<T>(T flyout) where T : FlyoutBase
    {
        if (Decorated.TryGetValue(flyout, out var existing))
        {
            ApplyState(flyout, existing);
            return flyout;
        }

        var state = new FlyoutDecoration
        {
            OriginalFlyoutStyle = flyout is Flyout f ? f.FlyoutPresenterStyle : null,
            OriginalMenuStyle = flyout is MenuFlyout m ? m.MenuFlyoutPresenterStyle : null
        };
        Decorated.Add(flyout, state);
        ApplyState(flyout, state);
        flyout.Opening += OnFlyoutOpening;
        flyout.Opened += OnFlyoutOpened;
        return flyout;
    }

    internal static void RefreshTheme(FlyoutBase flyout)
    {
        if (!Decorated.TryGetValue(flyout, out var state))
        {
            Decorate(flyout);
            return;
        }
        var previous = state.Solid;
        ApplyState(flyout, state);
        if (flyout is Flyout f && f.Content is FrameworkElement content)
            UpdateLiveFlyoutPresenter(content, state.Solid, previous);
    }

    private static void OnFlyoutOpening(object? sender, object e)
    {
        if (sender is FlyoutBase flyout && Decorated.TryGetValue(flyout, out var state))
            ApplyState(flyout, state);
        LiveGlassOverlayExclusion.SyncProcessPopups();
    }

    private static void OnFlyoutOpened(object? sender, object e) =>
        LiveGlassOverlayExclusion.SyncProcessPopups();

    private static void ApplyState(FlyoutBase flyout, FlyoutDecoration state)
    {
        var theme = TryGetThemeService();
        bool highContrast = theme?.IsHighContrast ?? s_accessibility.HighContrast;
        bool lowMemory = theme?.Current.LowMemory == true;
        bool light = theme?.Mode == ElementTheme.Light;
        bool useAcrylic = !highContrast && !lowMemory && IsAcrylicSupported();

        if (useAcrylic)
        {
            state.Acrylic ??= new DesktopAcrylicBackdrop();
            if (!ReferenceEquals(flyout.SystemBackdrop, state.Acrylic))
            {
                try { flyout.SystemBackdrop = state.Acrylic; }
                catch (Exception ex) when (ex is COMException or InvalidOperationException)
                {
                    useAcrylic = false;
                }
            }
        }

        if (useAcrylic)
        {
            if (state.Solid is not null)
            {
                if (flyout is Flyout f)
                    f.FlyoutPresenterStyle = state.OriginalFlyoutStyle;
                else if (flyout is MenuFlyout m)
                    m.MenuFlyoutPresenterStyle = state.OriginalMenuStyle;
                state.Solid = null;
            }
            return;
        }

        if (flyout.SystemBackdrop is not null)
        {
            try { flyout.SystemBackdrop = null; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }

        var surface = highContrast
            ? s_highContrast ??= new(ThemeService.Brush("BackgroundBrush"), ThemeService.Brush("TextPrimaryBrush"), ElementTheme.Default)
            : light
                ? s_light ??= new(new(SolidLightBackground), new(SolidLightBorder), ElementTheme.Light)
                : s_dark ??= new(new(SolidDarkBackground), new(SolidDarkBorder), ElementTheme.Dark);
        if (flyout is Flyout plainFlyout)
            plainFlyout.FlyoutPresenterStyle = surface.FlyoutStyle;
        else if (flyout is MenuFlyout menuFlyout)
            menuFlyout.MenuFlyoutPresenterStyle = surface.MenuStyle;
        state.Solid = surface;
    }

    private static ThemeService? TryGetThemeService()
    {
        try
        {
            return App.Current.Services.GetService(typeof(IThemeService)) as ThemeService;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException)
        {
            return null;
        }
    }

    private static bool IsAcrylicSupported()
    {
        try { return DesktopAcrylicController.IsSupported(); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or DllNotFoundException)
        {
            return false;
        }
    }

    private static void UpdateLiveFlyoutPresenter(FrameworkElement content, Surface? surface, Surface? previous)
    {
        try
        {
            for (DependencyObject? node = content; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is not FlyoutPresenter presenter) continue;
                presenter.RequestedTheme = surface?.Theme ?? TryGetThemeService()?.Mode ?? ElementTheme.Dark;
                if (surface is not null)
                {
                    presenter.Background = surface.Background;
                    presenter.BorderBrush = surface.Border;
                    presenter.BorderThickness = surface.Thickness;
                }
                else if (previous is not null && ReferenceEquals(presenter.Background, previous.Background))
                {
                    presenter.ClearValue(Control.BackgroundProperty);
                    presenter.ClearValue(Control.BorderBrushProperty);
                    presenter.ClearValue(Control.BorderThicknessProperty);
                }
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or InvalidOperationException or ObjectDisposedException) { }
    }
}
