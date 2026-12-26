using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WallArchivist.Services;

// Let DWM blur the live background. This never starts a screen-capture session.
internal sealed class FrostedBackdrop : SystemBackdrop
{
    private DesktopAcrylicController? _controller;
    private SystemBackdropConfiguration? _configuration;
    private AppearanceSettings _prefs = new();
    private Color _base;
    private bool _light;
    private BackdropPaintState? _lastPaintState;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(target, xamlRoot);
        var defaultConfig = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        _configuration = new SystemBackdropConfiguration
        {
            // Keep IsInputActive permanently true while connected so transient focus changes
            // (opening ComboBox/MenuFlyout/ContentDialog/Toast or activating a sibling window)
            // never snap DesktopAcrylicController to opaque dark FallbackColor (black flash).
            IsInputActive = true,
            IsHighContrast = defaultConfig.IsHighContrast,
            HighContrastBackgroundColor = defaultConfig.HighContrastBackgroundColor,
            Theme = defaultConfig.Theme
        };
        if (_controller is { } existing)
        {
            _controller = null;
            try { existing.Dispose(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }
        _controller = new DesktopAcrylicController();
        _controller.SetSystemBackdropConfiguration(_configuration);
        _controller.AddSystemBackdropTarget(target);
        _lastPaintState = null;
        Paint();
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target,
        XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        if (_configuration is not { } config || target is null || xamlRoot is null)
            return;

        var defaultConfig = GetDefaultSystemBackdropConfiguration(target, xamlRoot);
        if (config.IsHighContrast != defaultConfig.IsHighContrast)
            config.IsHighContrast = defaultConfig.IsHighContrast;
        if (config.HighContrastBackgroundColor != defaultConfig.HighContrastBackgroundColor)
            config.HighContrastBackgroundColor = defaultConfig.HighContrastBackgroundColor;
        if (config.Theme != defaultConfig.Theme)
            config.Theme = defaultConfig.Theme;
        if (!config.IsInputActive)
            config.IsInputActive = true;
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop target)
    {
        _lastPaintState = null;
        _configuration = null;
        if (_controller is { } previous)
        {
            _controller = null;
            try { previous.RemoveSystemBackdropTarget(target); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
            try { previous.Dispose(); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException) { }
        }
        base.OnTargetDisconnected(target);
    }

    internal void Configure(AppearanceSettings prefs, Color background, bool light)
    {
        _prefs = prefs;
        _base = background;
        _light = light;
        Paint();
    }

    private void Paint()
    {
        if (_controller is not { } surface) return;
        var next = BackdropPaintState.Compute(
            _prefs.Finish,
            _prefs.Frost,
            _prefs.Tint,
            new ArgbColor(_base.A, _base.R, _base.G, _base.B),
            _light);

        if (_lastPaintState == next)
            return;

        if (_lastPaintState is not { } prev || prev.FallbackColor != next.FallbackColor)
            surface.FallbackColor = ToWinUiColor(next.FallbackColor);
        if (_lastPaintState is not { } prevTint || prevTint.TintColor != next.TintColor)
            surface.TintColor = ToWinUiColor(next.TintColor);
        if (_lastPaintState is not { } prevTintOp || prevTintOp.TintOpacity != next.TintOpacity)
            surface.TintOpacity = next.TintOpacity;
        if (_lastPaintState is not { } prevLum || prevLum.LuminosityOpacity != next.LuminosityOpacity)
            surface.LuminosityOpacity = next.LuminosityOpacity;

        _lastPaintState = next;
    }

    private static Color ToWinUiColor(ArgbColor color) => Color.FromArgb(color.A, color.R, color.G, color.B);
}
