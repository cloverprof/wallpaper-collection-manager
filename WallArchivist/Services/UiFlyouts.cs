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
        public bool IsSolidApplied;
    }

    private static readonly ConditionalWeakTable<FlyoutBase, FlyoutDecoration> Decorated = new();
    private static readonly AccessibilitySettings s_accessibility = new();

    private static readonly Color SolidDarkBackground = Color.FromArgb(0xFF, 0x1B, 0x23, 0x33);
    private static readonly Color SolidDarkBorder = Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Color SolidLightBackground = Color.FromArgb(0xFF, 0xF7, 0xF8, 0xFB);
    private static readonly Color SolidLightBorder = Color.FromArgb(0x1A, 0x00, 0x00, 0x00);

    private static Style? s_solidDarkFlyoutStyle;
    private static Style? s_solidLightFlyoutStyle;
    private static Style? s_solidDarkMenuStyle;
    private static Style? s_solidLightMenuStyle;
    private static Style? s_highContrastFlyoutStyle;
    private static Style? s_highContrastMenuStyle;

    internal static MenuFlyout CreateMenu(FlyoutPlacementMode placement = FlyoutPlacementMode.Bottom)
    {
        var menu = new MenuFlyout { Placement = placement };
        Decorate(menu);
        return menu;
    }

    internal static T Decorate<T>(T flyout) where T : FlyoutBase
    {
        if (Decorated.TryGetValue(flyout, out _))
        {
            ApplyState(flyout);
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
        return flyout;
    }

    internal static void RefreshTheme(FlyoutBase flyout)
    {
        if (!Decorated.TryGetValue(flyout, out var state))
        {
            Decorate(flyout);
            return;
        }
        ApplyState(flyout, state);
        if (flyout is Flyout f && f.Content is FrameworkElement content)
            UpdateLiveFlyoutPresenter(content, state.IsSolidApplied);
    }

    private static void OnFlyoutOpening(object? sender, object e)
    {
        if (sender is FlyoutBase flyout && Decorated.TryGetValue(flyout, out var state))
            ApplyState(flyout, state);
    }

    private static void ApplyState(FlyoutBase flyout)
    {
        if (Decorated.TryGetValue(flyout, out var state))
            ApplyState(flyout, state);
    }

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
            if (state.IsSolidApplied)
            {
                if (flyout is Flyout f)
                    f.FlyoutPresenterStyle = state.OriginalFlyoutStyle;
                else if (flyout is MenuFlyout m)
                    m.MenuFlyoutPresenterStyle = state.OriginalMenuStyle;
                state.IsSolidApplied = false;
            }
            return;
        }

        if (flyout.SystemBackdrop is not null)
        {
            try { flyout.SystemBackdrop = null; }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
        }

        if (flyout is Flyout plainFlyout)
        {
            plainFlyout.FlyoutPresenterStyle = highContrast
                ? GetHighContrastFlyoutStyle()
                : GetSolidFlyoutStyle(light);
            state.IsSolidApplied = true;
        }
        else if (flyout is MenuFlyout menuFlyout)
        {
            menuFlyout.MenuFlyoutPresenterStyle = highContrast
                ? GetHighContrastMenuStyle()
                : GetSolidMenuStyle(light);
            state.IsSolidApplied = true;
        }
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

    private static void UpdateLiveFlyoutPresenter(FrameworkElement content, bool isSolidApplied)
    {
        var theme = TryGetThemeService();
        bool highContrast = theme?.IsHighContrast ?? s_accessibility.HighContrast;
        bool light = theme?.Mode == ElementTheme.Light;
        DependencyObject? current = content;
        while (current is not null)
        {
            if (current is FlyoutPresenter presenter)
            {
                if (highContrast)
                {
                    if (isSolidApplied)
                    {
                        var ui = new UISettings();
                        presenter.Background = new SolidColorBrush(ui.GetColorValue(UIColorType.Background));
                        presenter.BorderBrush = new SolidColorBrush(ui.GetColorValue(UIColorType.Foreground));
                        presenter.BorderThickness = new Thickness(2);
                    }
                }
                else
                {
                    presenter.RequestedTheme = light ? ElementTheme.Light : ElementTheme.Dark;
                    if (isSolidApplied)
                    {
                        presenter.Background = new SolidColorBrush(light ? SolidLightBackground : SolidDarkBackground);
                        presenter.BorderBrush = new SolidColorBrush(light ? SolidLightBorder : SolidDarkBorder);
                        presenter.BorderThickness = new Thickness(1);
                    }
                }
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }

    private static Style GetSolidFlyoutStyle(bool light)
    {
        if (light)
            return s_solidLightFlyoutStyle ??= BuildSolidStyle(
                typeof(FlyoutPresenter), "DefaultFlyoutPresenterStyle", SolidLightBackground, SolidLightBorder, light: true);
        return s_solidDarkFlyoutStyle ??= BuildSolidStyle(
            typeof(FlyoutPresenter), "DefaultFlyoutPresenterStyle", SolidDarkBackground, SolidDarkBorder, light: false);
    }

    private static Style GetSolidMenuStyle(bool light)
    {
        if (light)
            return s_solidLightMenuStyle ??= BuildSolidStyle(
                typeof(MenuFlyoutPresenter), "DefaultMenuFlyoutPresenterStyle", SolidLightBackground, SolidLightBorder, light: true);
        return s_solidDarkMenuStyle ??= BuildSolidStyle(
            typeof(MenuFlyoutPresenter), "DefaultMenuFlyoutPresenterStyle", SolidDarkBackground, SolidDarkBorder, light: false);
    }

    private static Style GetHighContrastFlyoutStyle() =>
        s_highContrastFlyoutStyle ??= BuildHighContrastStyle(typeof(FlyoutPresenter), "DefaultFlyoutPresenterStyle");

    private static Style GetHighContrastMenuStyle() =>
        s_highContrastMenuStyle ??= BuildHighContrastStyle(typeof(MenuFlyoutPresenter), "DefaultMenuFlyoutPresenterStyle");

    private static Style BuildSolidStyle(Type targetType, string baseStyleKey, Color background, Color border, bool light)
    {
        var style = new Style(targetType);
        if (Application.Current.Resources.TryGetValue(baseStyleKey, out var baseStyle) && baseStyle is Style s)
            style.BasedOn = s;
        style.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, light ? ElementTheme.Light : ElementTheme.Dark));
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(background)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(border)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        return style;
    }

    private static Style BuildHighContrastStyle(Type targetType, string baseStyleKey)
    {
        var ui = new UISettings();
        var style = new Style(targetType);
        if (Application.Current.Resources.TryGetValue(baseStyleKey, out var baseStyle) && baseStyle is Style s)
            style.BasedOn = s;
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(ui.GetColorValue(UIColorType.Background))));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(ui.GetColorValue(UIColorType.Foreground))));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(2)));
        return style;
    }
}
